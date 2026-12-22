using System.Globalization;
using System.Numerics;
using System.Xml;
using System.Xml.Linq;

namespace Saem.Connectors.OData;

/// <summary>
/// What the service's metadata (CSDL XML) says of its entity sets: the columns of each, the type of each column and the columns
/// that key it. A condition is written by the column's type — a number bare, text in quotes — and a page follows the last by the
/// set's own key, so neither can be written without it.
/// </summary>
internal sealed class ODataModel
{
    private readonly Dictionary<string, ODataSet> _sets = new(StringComparer.Ordinal);

    private ODataModel()
    {
    }

    public ODataSet? Set(string name) => _sets.GetValueOrDefault(name);

    public static ODataModel Parse(Stream csdl)
    {
        using var reader = XmlReader.Create(csdl, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        var document = XDocument.Load(reader);

        // Names are qualified by a schema's namespace or its alias; either may be used wherever a type is named.
        var types = new Dictionary<string, (string Name, XElement Declared)>(StringComparer.Ordinal);
        foreach (var schema in document.Descendants().Where(e => e.Name.LocalName == "Schema"))
        {
            foreach (var type in schema.Elements().Where(e => e.Name.LocalName is "EntityType" or "EnumType" or "TypeDefinition"))
            {
                foreach (var space in new[] { Attribute(schema, "Namespace"), Attribute(schema, "Alias") }.OfType<string>())
                {
                    types[$"{space}.{Attribute(type, "Name")}"] = ($"{Attribute(schema, "Namespace")}.{Attribute(type, "Name")}", type);
                }
            }
        }

        var model = new ODataModel();
        foreach (var set in document.Descendants().Where(e => e.Name.LocalName == "EntitySet"))
        {
            if (Attribute(set, "Name") is { } name && Attribute(set, "EntityType") is { } type)
            {
                model._sets[name] = Read(type, types);
            }
        }

        return model;
    }

    private static ODataSet Read(string typeName, Dictionary<string, (string Name, XElement Declared)> types)
    {
        var columns = new Dictionary<string, ODataColumn>(StringComparer.Ordinal);
        IReadOnlyList<string> key = [];

        // A type holds its base types' columns too, and the key is declared once, on whichever of them comes first.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var current = typeName; current is not null && seen.Add(current) && types.TryGetValue(current, out var found); current = Attribute(found.Declared, "BaseType"))
        {
            var type = found.Declared;
            foreach (var property in type.Elements().Where(e => e.Name.LocalName == "Property"))
            {
                if (Attribute(property, "Name") is { } name)
                {
                    columns.TryAdd(name, Column(name, Attribute(property, "Type") ?? "", types));
                }
            }

            if (type.Elements().FirstOrDefault(e => e.Name.LocalName == "Key") is { } declared)
            {
                key = [.. declared.Elements().Select(e => Attribute(e, "Name")).OfType<string>()];
            }
        }

        return new ODataSet(columns, key);
    }

    private static ODataColumn Column(string name, string type, Dictionary<string, (string Name, XElement Declared)> types)
    {
        if (types.TryGetValue(type, out var found))
        {
            var declared = found.Declared;
            if (declared.Name.LocalName == "TypeDefinition")
            {
                return new ODataColumn(name, Attribute(declared, "UnderlyingType") ?? "", null);
            }

            if (declared.Name.LocalName == "EnumType")
            {
                return new ODataColumn(name, found.Name, [.. declared.Elements().Where(e => e.Name.LocalName == "Member").Select(e => Attribute(e, "Name")).OfType<string>()]);
            }
        }

        return new ODataColumn(name, type, null);
    }

    private static string? Attribute(XElement element, string name) => element.Attribute(name)?.Value;
}

/// <summary>One entity set: its columns by name, and the columns that key it.</summary>
internal sealed record ODataSet(IReadOnlyDictionary<string, ODataColumn> Columns, IReadOnlyList<string> Key);

/// <summary>One column: its type as the metadata names it and, for an enumeration, the names of its members.</summary>
internal sealed record ODataColumn(string Name, string Type, IReadOnlyList<string>? Members)
{
    /// <summary>
    /// <paramref name="value"/> as a filter compares it with this column, or null when it is no value of the column's type. Only
    /// what was read as such a value is written, so a value cannot add anything to the filter.
    /// </summary>
    /// <exception cref="ODataSourceException">The column's type is not one a filter compares (binary, a collection, a structure).</exception>
    public string? Literal(string value)
    {
        if (Members is not null)
        {
            return Members.Contains(value, StringComparer.Ordinal) ? $"{Type}'{value}'" : null;
        }

        var invariant = CultureInfo.InvariantCulture;
        return Type switch
        {
            "Edm.String" => $"'{value.Replace("'", "''", StringComparison.Ordinal)}'",
            "Edm.Guid" => Guid.TryParseExact(value, "D", out var id) ? id.ToString("D", invariant) : null,
            "Edm.Byte" => Integer(value, byte.MinValue, byte.MaxValue),
            "Edm.SByte" => Integer(value, sbyte.MinValue, sbyte.MaxValue),
            "Edm.Int16" => Integer(value, short.MinValue, short.MaxValue),
            "Edm.Int32" => Integer(value, int.MinValue, int.MaxValue),
            "Edm.Int64" => Integer(value, long.MinValue, long.MaxValue),
            "Edm.Decimal" => decimal.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, invariant, out var number) ? number.ToString(invariant) : null,
            "Edm.Double" or "Edm.Single" => double.TryParse(value, NumberStyles.Float, invariant, out var real) && double.IsFinite(real) ? real.ToString("R", invariant) : null,
            "Edm.Boolean" => value is "true" or "false" ? value : null,
            "Edm.Date" => DateOnly.TryParseExact(value, "yyyy-MM-dd", invariant, DateTimeStyles.None, out _) ? value : null,
            "Edm.DateTimeOffset" => IsInstant(value) ? value : null,
            "Edm.TimeOfDay" => value.Length > 0 && value.All(c => char.IsAsciiDigit(c) || c is ':' or '.') && TimeOnly.TryParse(value, invariant, out _) ? value : null,
            _ => throw new ODataSourceException($"The column '{Name}' is of the type '{Type}', which a read does not compare."),
        };
    }

    private static string? Integer(string value, long least, long most) =>
        BigInteger.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) && number >= least && number <= most
            ? number.ToString(CultureInfo.InvariantCulture)
            : null;

    // Kept as written, since the service spells an instant with the fraction and offset it stores: only its characters are checked.
    private static bool IsInstant(string value) =>
        value.Length >= 17 && value.Contains('T', StringComparison.Ordinal) && value.All(c => char.IsAsciiDigit(c) || c is '-' or ':' or '.' or '+' or 'T' or 'Z')
        && (value.EndsWith('Z') || value[10..].Any(c => c is '+' or '-'))
        && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
}
