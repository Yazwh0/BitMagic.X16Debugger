using BitMagic.X16Debugger;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Schema;
using Newtonsoft.Json.Schema.Generation;
using Newtonsoft.Json.Serialization;
using System.ComponentModel;
using System.Reflection;

namespace JsonSchemaGenerator;

/// <summary>
/// Builds the project.json schema from <see cref="X16DebugProject"/>.
/// Newtonsoft's generator gives the shape; this adds what it can't work out: the defaults (taken from
/// a new instance of each type), byte arrays as lists of numbers, the different kinds of 'files' entry,
/// and the hints from the attributes in ProjectSchemaAttributes.cs for the settings editor.
/// </summary>
internal static class ProjectSchema
{
    private static readonly IContractResolver Resolver = new CamelCasePropertyNamesContractResolver();
    private static readonly JsonSerializer Serializer = JsonSerializer.Create(new JsonSerializerSettings { ContractResolver = Resolver });

    // The kinds of entry in 'files', as DebugProjectFileConverter reads them.
    private static readonly (string Name, Type Type, string Description)[] ProjectFileTypes =
    [
        ("bitmagic", typeof(BitmagicInputFile), "A BitMagic source file."),
        ("cc65", typeof(Cc65InputFile), "A program built with cc65 (ca65, ld65)."),
    ];

    public static JSchema Generate()
    {
        var generator = new JSchemaGenerator
        {
            ContractResolver = Resolver,
            // Only properties marked Required.Always are required, everything else can be left out.
            DefaultRequired = Required.Default,
            // Each property gets its own schema, so its default and hints don't leak to others of the same type.
            SchemaIdGenerationHandling = SchemaIdGenerationHandling.None,
            SchemaReferenceHandling = SchemaReferenceHandling.None,
            SchemaLocationHandling = SchemaLocationHandling.Inline,
        };

        var schema = generator.Generate(typeof(X16DebugProject), false);
        schema.SchemaVersion = new Uri("http://json-schema.org/draft-07/schema#");
        schema.Title = "BitMagic debug project";
        AnnotateObject(generator, schema, typeof(X16DebugProject));

        return schema;
    }

    private static void AnnotateObject(JSchemaGenerator generator, JSchema schema, Type type)
    {
        if (Resolver.ResolveContract(type) is not JsonObjectContract contract)
            return;

        schema.Id = null; // [JsonObject("name")] gives some types one
        schema.Type = JSchemaType.Object;
        schema.AllowAdditionalProperties = true;

        var instance = Activator.CreateInstance(type) ?? throw new Exception($"Cannot create a {type.Name}");

        foreach (var property in contract.Properties)
        {
            if (property.Ignored || property.PropertyName == null || property.UnderlyingName == null)
                continue;

            if (!schema.Properties.TryGetValue(property.PropertyName, out var propertySchema))
                continue;

            var info = type.GetProperty(property.UnderlyingName) ?? throw new Exception($"No property {type.Name}.{property.UnderlyingName}");
            var value = property.ValueProvider?.GetValue(instance);

            AnnotateProperty(generator, propertySchema, info, value);
        }
    }

    private static void AnnotateProperty(JSchemaGenerator generator, JSchema schema, PropertyInfo info, object? value)
    {
        var type = Nullable.GetUnderlyingType(info.PropertyType) ?? info.PropertyType;
        var elementType = type.IsArray ? type.GetElementType() : null;

        // Null is only allowed where it's the default, eg optional sections like compileOptions.
        if (value != null && schema.Type != null)
            schema.Type &= ~JSchemaType.Null;

        if (type == typeof(byte[]))
        {
            schema.Type = JSchemaType.Array | (value == null ? JSchemaType.Null : JSchemaType.None);
            schema.Items.Clear();
            schema.Items.Add(new JSchema { Type = JSchemaType.Integer, Minimum = 0, Maximum = 255 });
        }
        else if (type == typeof(JObject))
        {
            schema.Type = JSchemaType.Object | JSchemaType.Null;
        }
        else if (type == typeof(object))
        {
            schema.Type = JSchemaType.String | JSchemaType.Integer;
        }
        else if (type == typeof(byte))
        {
            schema.Minimum = 0;
            schema.Maximum = 255;
        }
        else if (elementType != null && typeof(IDebugProjectFile).IsAssignableFrom(elementType))
        {
            schema.Items.Clear();
            schema.Items.Add(ProjectFileSchema(generator));
        }
        else if (elementType != null && schema.Items.Count == 1)
        {
            var items = schema.Items[0];
            if (items.Type != null)
                items.Type &= ~JSchemaType.Null;

            if (Resolver.ResolveContract(elementType) is JsonObjectContract)
                AnnotateObject(generator, items, elementType);
        }
        else if (Resolver.ResolveContract(type) is JsonObjectContract)
        {
            // Nested section: its properties carry their own defaults, the section has none of its own.
            AnnotateObject(generator, schema, type);
            if (value == null)
                schema.Type |= JSchemaType.Null;
        }

        if (value != null && info.GetCustomAttribute<SchemaNoDefaultAttribute>() == null && (type == typeof(object) || Resolver.ResolveContract(type) is not JsonObjectContract))
            schema.Default = ToToken(value);

        AddHints(schema, info, elementType);
    }

    private static void AddHints(JSchema schema, PropertyInfo info, Type? elementType)
    {
        // as the source has them, which depends on how it was checked out
        schema.Description = schema.Description?.Replace("\r\n", "\n");

        if (info.GetCustomAttribute<CategoryAttribute>() is { } category)
            schema.ExtensionData["x-category"] = category.Category;

        if (info.GetCustomAttribute<EditorHintAttribute>() is { } hint)
        {
            // On a list of strings the hint is for each item, eg a list of files.
            var target = elementType == typeof(string) && schema.Items.Count == 1 ? schema.Items[0] : schema;
            target.ExtensionData["x-editor"] = hint.Kind.ToString().ToLowerInvariant();
            if (hint.Filter.Length > 0)
                target.ExtensionData["x-fileFilter"] = new JArray(hint.Filter);
        }

        if (info.GetCustomAttribute<SchemaExamplesAttribute>() is { } examples)
            schema.ExtensionData["examples"] = new JArray(examples.Examples);

        if (info.GetCustomAttribute<SchemaEnumAttribute>() is { } values)
        {
            if (info.GetCustomAttribute<JsonConverterAttribute>()?.ConverterType == typeof(OneOrMoreConverter))
            {
                schema.Type = null;
                schema.Items.Clear();
                schema.AnyOf.Add(OneOf(values.Values));
                schema.AnyOf.Add(new JSchema { Type = JSchemaType.Array, Items = { OneOf(values.Values) } });
                schema.AnyOf.Add(new JSchema { Type = JSchemaType.Null });
            }
            else
            {
                schema.Enum.Clear();
                foreach (var i in values.Values)
                    schema.Enum.Add(i);
            }
        }

        if (info.GetCustomAttribute<SchemaDeprecatedAttribute>() is { } deprecated)
        {
            schema.ExtensionData["deprecated"] = true;
            schema.ExtensionData["deprecationMessage"] = deprecated.Message; // shown by VS Code
        }
    }

    private static JSchema OneOf(IEnumerable<string> values)
    {
        var toReturn = new JSchema { Type = JSchemaType.String };
        foreach (var i in values)
            toReturn.Enum.Add(i);
        return toReturn;
    }

    /// <summary>
    /// 'files' holds different kinds of entry, told apart by their 'type'.
    /// </summary>
    private static JSchema ProjectFileSchema(JSchemaGenerator generator)
    {
        var item = new JSchema { Type = JSchemaType.Object };

        foreach (var (name, type, description) in ProjectFileTypes)
        {
            var schema = generator.Generate(type, false);
            AnnotateObject(generator, schema, type);

            schema.Title = name;
            schema.Description = description;
            schema.Properties["type"] = new JSchema { Const = name, Description = $"'{name}': {description}" };
            schema.Required.Add("type");

            item.OneOf.Add(schema);
        }

        return item;
    }

    private static JToken ToToken(object value) => value switch
    {
        // Newtonsoft writes byte[] as base64, but projects list the bytes.
        byte[] bytes => new JArray(bytes.Select(i => (int)i)),
        _ => JToken.FromObject(value, Serializer)
    };

    /// <summary>
    /// The schema in the VSC extension, found by going up from the generator to the BitMagic folder.
    /// </summary>
    public static string DefaultOutput() => Path.Combine(ExtensionFolder(), "debugProject.schema.json");

    public static string ExtensionFolder()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder != null)
        {
            var extension = Path.Combine(folder.FullName, "BitMagic.VSC", "Bitmagic.VscExtension");
            if (Directory.Exists(extension))
                return extension;

            folder = folder.Parent;
        }

        throw new Exception("Cannot find BitMagic.VSC/Bitmagic.VscExtension above the generator, use --output.");
    }
}
