using System;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Registry.Web.Models;

/// <summary>
/// Renders the Hub module of the permission matrix: the levels with their names and role tags, the capabilities
/// and every row of <see cref="PermissionMatrix"/>. The Hub is built without the Registry tool chain, so the
/// module is committed in the Hub repository, and a Registry unit test fails while it differs from this output.
/// </summary>
public static class PermissionMatrixModule
{
    /// <summary>The Hub module, from the repository root.</summary>
    public const string HubPath = "Registry.Web/ClientApp/webapp/js/libs/generated/permissionMatrix.js";

    /// <summary>The file the rows and levels are defined in.</summary>
    public const string SourcePath = "Registry.Web/Models/OrganizationPermission.cs";

    /// <summary>The environment variable that makes the module test write the module instead of comparing it.</summary>
    public const string UpdateVariable = "REGISTRY_UPDATE_SNAPSHOTS";

    /// <summary>The command that writes the module from the matrix.</summary>
    public const string RegenerateCommand =
        UpdateVariable + "=1 dotnet test Registry.Web.UnitTest --filter \"FullyQualifiedName~PermissionMatrixModuleTests\"";

    /// <summary>The text of the Hub module, with LF line endings.</summary>
    public static string Render()
    {
        var js = new StringBuilder();

        js.Append("// @ts-check\n");
        js.Append("// Generated file: do not edit.\n");
        js.Append("// Generated from ").Append(SourcePath).Append(" (PermissionMatrix and PermissionLevels).\n");
        js.Append("// Regenerate with, from the Registry repository root:\n");
        js.Append("//     ").Append(RegenerateCommand).Append('\n');
        js.Append("// The Hub build does not need the Registry tool chain: commit this file after it changes.\n");
        js.Append('\n');

        js.Append("/** @typedef {'read' | 'write' | 'delete' | 'admin'} Capability */\n");
        js.Append("/** @typedef {'organization' | 'dataset'} PermissionScope */\n");
        js.Append("/** @typedef {{ value: number, key: string, name: string, role: string }} PermissionLevel */\n");
        js.Append("/** @typedef {{ scope: PermissionScope, capability: Capability, membersOnly: boolean }} PermissionRow */\n");
        js.Append('\n');

        js.Append("// The organization levels, lowest first, with the name and the role tag shown for each\n");
        js.Append("/** @type {readonly Readonly<PermissionLevel>[]} */\n");
        js.Append("export const PERMISSION_LEVELS = Object.freeze([\n");
        foreach (var level in PermissionLevels.All)
        {
            js.Append("    Object.freeze({ value: ").Append(((int)level.Level).ToString(CultureInfo.InvariantCulture))
                .Append(", key: ").Append(Quote(level.Key))
                .Append(", name: ").Append(Quote(level.Name))
                .Append(", role: ").Append(Quote(level.Role)).Append(" }),\n");
        }
        js.Append("]);\n");
        js.Append('\n');

        js.Append("// What an action asks of a member, lowest first\n");
        js.Append("/** @type {readonly Capability[]} */\n");
        js.Append("export const CAPABILITIES = Object.freeze([")
            .Append(string.Join(", ", Enum.GetValues<Capability>().Select(c => Quote(Wire(c.ToString())))))
            .Append("]);\n");
        js.Append('\n');

        js.Append("// Every guarded action: what it is done on and the capability it needs. A row with membersOnly needs the\n");
        js.Append("// isMember of the organization's permissions too: the public read of a public organization grants none of them\n");
        js.Append("/** @type {Readonly<Record<string, Readonly<PermissionRow>>>} */\n");
        js.Append("export const PERMISSION_MATRIX = Object.freeze({\n");
        foreach (var action in PermissionMatrix.All)
        {
            js.Append("    ").Append(Quote(action.Id))
                .Append(": Object.freeze({ scope: ").Append(Quote(Wire(action.Scope.ToString())))
                .Append(", capability: ").Append(Quote(Wire(action.Capability.ToString())))
                .Append(", membersOnly: ").Append(action.MembersOnly ? "true" : "false").Append(" }),\n");
        }
        js.Append("});\n");

        return js.ToString();
    }

    // The wire name of an enum member is its name with a lower first letter
    private static string Wire(string name) => char.ToLowerInvariant(name[0]) + name[1..];

    // The texts of the module are names written in code; one that needed escaping would break the module
    private static string Quote(string text) =>
        text.AsSpan().IndexOfAny('\'', '\\') >= 0
            ? throw new ArgumentException($"'{text}' cannot be written as a JavaScript string without escaping", nameof(text))
            : "'" + text + "'";
}
