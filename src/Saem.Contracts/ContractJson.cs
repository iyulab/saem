using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Saem.Contracts;

/// <summary>
/// The contract on the wire. An answer names its case in <c>kind</c> — <c>answered</c> or
/// <c>refused</c> — and is read back through the same constructors that hold its rules in memory, so
/// a payload that would carry an answer with no claim, or a claim with no source, fails while it is
/// read. Members are camelCase, a refusal's reason travels by name, and <c>kind</c> may appear anywhere
/// among the members: a consumer that is not .NET writes them in its own order.
/// </summary>
[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    UseStringEnumConverter = true,
    AllowOutOfOrderMetadataProperties = true)]
[JsonSerializable(typeof(LookupCall))]
[JsonSerializable(typeof(LookupAnswer))]
[JsonSerializable(typeof(LookupFailed))]
[JsonSerializable(typeof(RecordsCall))]
[JsonSerializable(typeof(RecordsLine))]
public sealed partial class ContractJson : JsonSerializerContext
{
    private static readonly JsonWriterOptions TextOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// <paramref name="answer"/> as JSON text a model reads: letters stand as they are, in any script. The default writer spells
    /// every letter outside ASCII as its code (<c>\uXXXX</c>) — the same JSON to a parser, but a model handed the text copies
    /// the codes back as other letters. Not for embedding in HTML, which the default's escapes are for.
    /// </summary>
    public static string Text(JsonElement answer)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, TextOptions))
        {
            answer.WriteTo(writer);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
