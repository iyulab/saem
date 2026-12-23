using System.Text.Json;
using Xunit;

namespace Saem.Contracts.Tests;

/// <summary>A key of one part is that part and travels as a string; one of several is all of them in order and travels as an array.</summary>
public class KeyPartsTests
{
    private static LookupCall? Read(string key) =>
        JsonSerializer.Deserialize($$"""{ "start": { "type": "Step", "key": {{key}} }, "path": [], "read": ["name"] }""", ContractJson.Default.LookupCall);

    private static string Written(LookupCall call) => JsonSerializer.SerializeToElement(call, ContractJson.Default.LookupCall).GetProperty("start").GetProperty("key").GetRawText();

    [Theory]
    [InlineData("\"7\"", 1, "7", "\"7\"")]
    [InlineData("[\"7\"]", 1, "7", "\"7\"")]
    [InlineData("[ \"7\", \"10\" ]", 2, "[\"7\",\"10\"]", "[\"7\",\"10\"]")]
    [InlineData("\"[\\\"7\\\",\\\"10\\\"]\"", 1, "[\"7\",\"10\"]", null)]
    public void A_key_reads_back_as_it_was_given(string json, int parts, string text, string? written)
    {
        var call = Read(json)!;

        Assert.Equal((parts, text), (call.Start.Key!.Count, call.Start.Key.Text));
        Assert.Equal(call, Read(Written(call)), (a, b) => a!.Start == b!.Start);
        if (written is not null)
        {
            Assert.Equal(written, Written(call));
        }
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("[\"7\", 10]")]
    [InlineData("[\"7\", null]")]
    [InlineData("[[\"7\"]]")]
    [InlineData("7")]
    [InlineData("{}")]
    public void What_is_not_a_text_or_several_is_no_key(string json) => Assert.Throws<JsonException>(() => Read(json));

    /// <summary>The text of several cannot be taken for that of others, whatever is in them, and reads back only as a key of as many parts.</summary>
    [Fact]
    public void The_text_of_a_key_names_it_alone_and_reads_back()
    {
        KeyParts[] keys = [new(["7", "10"]), new(["7,10", ""]), new(["7\",\"10", "x"]), new(["10", "7"]), new(["하나", "a/b"])];

        Assert.Equal(keys.Length, keys.Select(k => k.Text).Distinct(StringComparer.Ordinal).Count());
        Assert.All(keys, key => Assert.Equal(key, KeyParts.Read(key.Text, 2)));
        Assert.Contains("하나", keys[4].Text, StringComparison.Ordinal);
        Assert.Equal("line, step", $"{new KeyParts(["line", "step"])}");
        Assert.Null(KeyParts.Read("""["7","10"]""", 3));
        Assert.Null(KeyParts.Read("7", 2));
        Assert.Null(KeyParts.Read("""["7",10]""", 2));
        Assert.Equal("""["7","10"]""", Assert.Single(KeyParts.Read("""["7","10"]""", 1)!));
        Assert.NotEqual(new KeyParts("""["7","10"]"""), new KeyParts(["7", "10"]));
    }

    [Fact]
    public void The_answers_schema_gives_both_shapes_of_a_key()
    {
        var key = ContractSchema.Answer.GetProperty("$defs").GetProperty("entityKey").GetProperty("properties").GetProperty("key").GetProperty("anyOf");

        Assert.Equal(["string", "array"], key.EnumerateArray().Select(s => s.GetProperty("type").GetString()));
    }
}
