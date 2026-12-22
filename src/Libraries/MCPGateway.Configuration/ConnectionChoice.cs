using System.Collections.Immutable;

namespace MCPGateway.Configuration;

/// <summary>Administrator-selected eligibility. Empty Names represents explicit allNames.</summary>
public sealed record ConnectionChoice(string Id, ImmutableArray<string> Names, bool AllowCreate)
{
    /// <summary>Internal assignment key disjoint from every valid name.</summary>
    public string Key => ":" + Id;

    /// <summary>Validate the unmodified user input before any lookup or provider operation.</summary>
    internal static bool ValidName(string name) => Field.IsIdentifier(name) && !name.EndsWith('_') &&
        !name.Contains("__", StringComparison.Ordinal);

    public bool Permits(string name) => ValidName(name) && (Names.IsEmpty || Names.Contains(name));

    internal static ConnectionChoice Read(Field field, BackendDefinition backend)
    {
        field.Object("mode", "id", "names", "allNames", "allowCreate");
        if (field["mode"].Token() != "selectable" || backend.Auth is not BackendAuthentication.OAuth ||
            field["names"].Missing == field["allNames"].Missing ||
            !field["allNames"].Missing && !field["allNames"].Boolean())
            throw field.Error("choose names or allNames for an interactive OAuth backend");
        var create = !field["allowCreate"].Missing && field["allowCreate"].Boolean();
        if (create && backend.MaxUserConnections == null)
            throw field.Error("creation requires maxUserConnections on the backend");
        return new(field["id"].Identifier(), field["names"].List(name => backend.ValidConnection(name.Identifier()) ? name.Token() : throw name.Error(), optional: true), create);
    }
}
