namespace BitMagic.X16Debugger;

/// <summary>
/// How a project setting should be edited, for the project.json schema and the settings editor.
/// </summary>
public enum EditorKind
{
    /// <summary>A file on the host.</summary>
    File,
    /// <summary>A folder on the host.</summary>
    Folder,
    /// <summary>A 16-bit address, best shown in hex.</summary>
    Address,
}

/// <summary>
/// Hint for the settings editor, written to the schema as <c>x-editor</c> (and <c>x-fileFilter</c>).
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class EditorHintAttribute(EditorKind kind) : Attribute
{
    public EditorKind Kind => kind;

    /// <summary>File extensions to offer in the file picker, without the dot, eg "bmasm".</summary>
    public string[] Filter { get; init; } = [];
}

/// <summary>
/// Suggested values for a string setting, written to the schema as <c>examples</c>.
/// Other values are still allowed.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class SchemaExamplesAttribute(params string[] examples) : Attribute
{
    public string[] Examples => examples;
}

/// <summary>
/// The only values allowed for a string setting, written to the schema as <c>enum</c>.
/// Either list them, or give a type to take them from: an enum, or a class with a static Names.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class SchemaEnumAttribute : Attribute
{
    public SchemaEnumAttribute(params string[] values) => Values = values;
    public SchemaEnumAttribute(Type type) => Values = type.IsEnum ? Enum.GetNames(type) :
        type.GetProperty("Names")?.GetValue(null) as string[] ?? throw new ArgumentException($"{type.Name} has no static Names.");

    public string[] Values { get; }
}

/// <summary>
/// The setting is no longer used. It's marked deprecated in the schema and hidden by the settings editor.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class SchemaDeprecatedAttribute(string message) : Attribute
{
    public string Message => message;
}

/// <summary>
/// The setting has no default in the schema, so the settings editor always writes it, even when it's
/// the type's own default (eg a window position of 0, which isn't the same as no position).
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class SchemaNoDefaultAttribute : Attribute
{
}
