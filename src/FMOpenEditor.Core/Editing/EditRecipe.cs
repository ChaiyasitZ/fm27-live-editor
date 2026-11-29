using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using FMOpenEditor.Core.Model;

namespace FMOpenEditor.Core.Editing;

public sealed class EditRecipeStep
{
    public EntityKind Kind { get; set; }
    public int Id { get; set; }
    public string? EntityName { get; set; }
    public string Property { get; set; } = "";
    public string? Value { get; set; }
}

/// <summary>
/// Portable JSON recipe of entity edits keyed by game Unique ID, allowing a user to export their
/// edits and re-apply them to another save or after reloading.
/// </summary>
public sealed class EditRecipe
{
    public string Name { get; set; } = "Edit Recipe";
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public List<EditRecipeStep> Edits { get; set; } = [];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <summary>
    /// Captures all staged pending changes in <paramref name="session"/>, or the last committed save batch
    /// when there are no pending changes.
    /// </summary>
    public static EditRecipe FromSession(EditorSession session, string name = "Edit Recipe")
    {
        var source = session.Changes.Count > 0
            ? (IEnumerable<PendingChange>)session.Changes.Pending
            : session.Changes.PeekUndo() ?? [];

        var recipe = new EditRecipe { Name = name, CreatedUtc = DateTime.UtcNow };
        foreach (var c in source)
        {
            recipe.Edits.Add(new EditRecipeStep
            {
                Kind = c.Entity.Kind,
                Id = c.Entity.Id,
                EntityName = session.NameOf(c.Entity.Kind, c.Entity.Id),
                Property = c.Key,
                Value = SerializeValue(c.Value),
            });
        }
        return recipe;
    }

    /// <summary>Applies every step in this recipe whose entity ID and property are editable in <paramref name="session"/>.</summary>
    public (int Applied, int Skipped) ApplyTo(EditorSession session)
    {
        var applied = 0;
        var skipped = 0;
        foreach (var step in Edits)
        {
            if (session.Database.Find(step.Kind, step.Id) is not { } entity
                || !session.CanEdit(step.Kind, step.Property)
                || PropertyCatalog.Find(step.Kind, step.Property) is not { } def)
            {
                skipped++;
                continue;
            }
            session.Set(entity, step.Property, step.Value is null ? null : Values.Coerce(def, step.Value));
            applied++;
        }
        return (applied, skipped);
    }

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    public static EditRecipe FromJson(string json) =>
        JsonSerializer.Deserialize<EditRecipe>(json, JsonOptions)
        ?? throw new InvalidDataException("Edit recipe JSON is empty.");

    public void Save(string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(path, ToJson());
    }

    public static EditRecipe Load(string path) => FromJson(File.ReadAllText(path));

    private static string? SerializeValue(object? value) => value switch
    {
        null => null,
        DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString(),
    };
}
