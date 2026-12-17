using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Registry.Web.Models.DTO;

namespace Registry.Web.Services.Configuration;

/// <summary>
/// The field kinds of the admin configuration view (out of <c>ConfigurationDataBuilder</c>): each compares a
/// configured value with its default; a sensitive field only says whether it is set.
/// </summary>
public static class ConfigurationFields
{
    // ---------------------------------------------------------------------------
    // Helper: build a section with IsActive computed from field differences
    // ---------------------------------------------------------------------------

    public static ConfigurationSectionDataDto Section(
        string name, string title, string description,
        List<ConfigurationFieldDataDto> fields)
    {
        var isActive = fields.Any(f =>
        {
            if (f.FieldType == InfoFieldType) return false;
            if (f.Sensitive) return f.IsSet;
            return f.CurrentValue != null && f.CurrentValue != f.DefaultValue;
        });
        return new ConfigurationSectionDataDto
        {
            Name = name,
            Title = title,
            Description = description,
            IsActive = isActive,
            Fields = fields
        };
    }

    // ---------------------------------------------------------------------------
    // Helper: build a single field DTO
    // ---------------------------------------------------------------------------

    public static ConfigurationFieldDataDto Field(
        string key, string displayName, string fieldType, string description,
        string? currentValue = null, string? defaultValue = null,
        bool sensitive = false, bool isSet = false,
        string[]? enumOptions = null, int? minValue = null, int? maxValue = null,
        string? unit = null)
    {
        return new ConfigurationFieldDataDto
        {
            Key = key,
            DisplayName = displayName,
            FieldType = fieldType,
            Description = description,
            CurrentValue = sensitive ? null : currentValue,
            DefaultValue = sensitive ? null : defaultValue,
            Sensitive = sensitive,
            IsSet = isSet,
            EnumOptions = enumOptions,
            MinValue = minValue,
            MaxValue = maxValue,
            Unit = unit
        };
    }

    // ---------------------------------------------------------------------------
    // Helper: build an informational field
    // ---------------------------------------------------------------------------

    /// <summary>The field type of a value the view shows but that is not a setting: read-only, never exported to appsettings.json.</summary>
    public const string InfoFieldType = "info";

    /// <summary>A value the administrator should see in the section (an identifier, a state) but cannot set.</summary>
    public static ConfigurationFieldDataDto InfoField(
        string key, string displayName, string description, string value)
    {
        return Field(key, displayName, InfoFieldType, description, value, value);
    }

    // ---------------------------------------------------------------------------
    // Helper: build a field from a string property comparison
    // ---------------------------------------------------------------------------

    public static ConfigurationFieldDataDto StringField(
        string key, string displayName, string description,
        string? currentValue, string? defaultValue,
        string fieldType = "text", string? unit = null)
    {
        return Field(key, displayName, fieldType, description,
            currentValue, defaultValue, unit: unit);
    }

    // ---------------------------------------------------------------------------
    // Helper: build a field from an int/long property comparison
    // ---------------------------------------------------------------------------

    public static ConfigurationFieldDataDto NumberField(
        string key, string displayName, string description,
        long currentValue, long defaultValue,
        int? minValue = null, int? maxValue = null, string? unit = null)
    {
        return Field(key, displayName, "number", description,
            currentValue.ToString(CultureInfo.InvariantCulture), defaultValue.ToString(CultureInfo.InvariantCulture),
            minValue: minValue, maxValue: maxValue, unit: unit);
    }

    // ---------------------------------------------------------------------------
    // Helper: build a field from a nullable int/long property comparison
    // ---------------------------------------------------------------------------

    public static ConfigurationFieldDataDto NullableNumberField(
        string key, string displayName, string description,
        long? currentValue, long? defaultValue,
        int? minValue = null, int? maxValue = null, string? unit = null)
    {
        return Field(key, displayName, "number", description,
            currentValue?.ToString(CultureInfo.InvariantCulture), defaultValue?.ToString(CultureInfo.InvariantCulture),
            minValue: minValue, maxValue: maxValue, unit: unit);
    }

    // ---------------------------------------------------------------------------
    // Helper: build a field from a bool property comparison
    // ---------------------------------------------------------------------------

    public static ConfigurationFieldDataDto BoolField(
        string key, string displayName, string description,
        bool currentValue, bool defaultValue)
    {
        return Field(key, displayName, "bool", description,
            currentValue.ToString(), defaultValue.ToString());
    }

    // ---------------------------------------------------------------------------
    // Helper: build a field from a TimeSpan? property comparison
    // ---------------------------------------------------------------------------

    public static ConfigurationFieldDataDto TimeSpanField(
        string key, string displayName, string description,
        TimeSpan? currentValue, TimeSpan? defaultValue)
    {
        return Field(key, displayName, "timespan", description,
            currentValue?.ToString(), defaultValue?.ToString());
    }

    // ---------------------------------------------------------------------------
    // Helper: build a field from a string[] property comparison
    // ---------------------------------------------------------------------------

    public static ConfigurationFieldDataDto ArrayField(
        string key, string displayName, string description,
        string[]? currentValue, string[]? defaultValue)
    {
        var cv = currentValue != null ? string.Join(",", currentValue) : null;
        var dv = defaultValue != null ? string.Join(",", defaultValue) : null;
        return Field(key, displayName, "array", description, cv, dv);
    }

    // ---------------------------------------------------------------------------
    // Helper: build a sensitive field (password, secret, token)
    // ---------------------------------------------------------------------------

    /// <summary>
    /// What a secret that is set shows in place of its value inside a JSON field (the token of a node), where a field of
    /// its own cannot say set or not set: the value is never sent. The Hub writes the same placeholder for a sensitive field
    /// that is set in a copy of the whole file, for the administrator to fill in.
    /// </summary>
    public const string SecretPlaceholder = "<CHANGE-ME>";

    public static ConfigurationFieldDataDto SensitiveField(
        string key, string displayName, string description,
        string? currentValue, string? defaultValue)
    {
        var isSet = !string.IsNullOrEmpty(currentValue) && currentValue != defaultValue;
        return Field(key, displayName, "password", description,
            sensitive: true, isSet: isSet);
    }

    // ---------------------------------------------------------------------------
    // Helper: build an enum field
    // ---------------------------------------------------------------------------

    public static ConfigurationFieldDataDto EnumField(
        string key, string displayName, string description,
        string? currentValue, string? defaultValue, string[] enumOptions)
    {
        return Field(key, displayName, "enum", description,
            currentValue, defaultValue, enumOptions: enumOptions);
    }

    // ---------------------------------------------------------------------------
    // Helper: describe the members of one entry of a JSON field
    // ---------------------------------------------------------------------------

    /// <summary>
    /// The members an entry of a JSON field accepts, read from the type Registry binds the entry to, so the
    /// description of the field cannot name a member the binder does not know: the public settable properties
    /// in declaration order, by the name the view writes them with (no naming policy), each with a hint of its
    /// kind when that is not text: an enum's names (<c>A|B|C</c>), <c>array</c>, <c>bool</c> or <c>number</c>.
    /// </summary>
    public static string EntryMembers<T>()
    {
        var members = typeof(T)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanWrite)
            .OrderBy(p => p.MetadataToken)
            .Select(p => KindHint(p.PropertyType) is { } hint ? $"{p.Name} ({hint})" : p.Name);
        return string.Join(", ", members);
    }

    private static string? KindHint(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type.IsEnum) return string.Join("|", Enum.GetNames(type));
        if (type == typeof(string)) return null;
        if (type == typeof(bool)) return "bool";
        if (type.IsPrimitive || type == typeof(decimal)) return "number";
        if (typeof(IEnumerable).IsAssignableFrom(type)) return "array";
        return "object";
    }

    // The admin view shows a section as the JSON of appsettings.json: member names as written in the file (no policy),
    // enums by name, indented, with the same line ends whatever the system of the server
    private static readonly JsonSerializerOptions DisplayOptions = new()
    {
        WriteIndented = true,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() }
    };

    // ---------------------------------------------------------------------------
    // Helper: build a JSON field (complex object serialized as indented JSON text)
    // ---------------------------------------------------------------------------

    public static ConfigurationFieldDataDto JsonField(
        string key, string displayName, string description,
        object? currentValue, object? defaultValue, bool? isSet = null)
    {
        // Serialize enums by name (e.g. "Disabled") so the generated JSON is human-readable
        // and round-trips cleanly back into appsettings.json.
        var curr = currentValue != null ? JsonSerializer.Serialize(currentValue, DisplayOptions) : null;
        var def = defaultValue != null ? JsonSerializer.Serialize(defaultValue, DisplayOptions) : null;
        return Field(key, displayName, "json", description,
            curr, def, isSet: isSet ?? currentValue != null);
    }
}
