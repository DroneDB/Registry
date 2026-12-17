using System;
using System.Text.Json;
using Registry.Web.Exceptions;

namespace Registry.Web.Services.HeavyTasks.Ports;

/// <summary>
/// The one rule of a tool's <see cref="IHeavyTool.InputSchema"/> that a submit enforces for every tool: an object whose
/// schema says <c>"additionalProperties": false</c> holds only the members its <c>properties</c> name. The tools read
/// their parameters leniently (<see cref="ToolParameters"/>) and would ignore any other member, so a request that sends
/// one (a misspelled option, an option the tool does not have) would run as if it had not been sent. It is checked when
/// a request is submitted, never when a queued task runs or is retried: a task stored by an earlier version keeps running.
/// No other keyword of the schema is applied here; the tools validate the values themselves.
/// </summary>
public static class ToolParameterSchema
{
    /// <summary>
    /// Refuses <paramref name="parameters"/> when they hold a member that the schema of <paramref name="tool"/> does not
    /// declare where its object is closed, at any depth (the members of a declared object, the items of a declared array).
    /// </summary>
    /// <exception cref="InvalidFieldException">The first such member, keyed by its path in the parameters (<c>threads</c>,
    /// <c>boxes[0].size</c>), as the tools key the parameters they refuse.</exception>
    public static void EnsureOnlyDeclaredMembers(IHeavyTool tool, JsonElement parameters)
    {
        ArgumentNullException.ThrowIfNull(tool);

        if (FirstUndeclared(tool.InputSchema.RootElement, parameters, "") is { } path)
            throw new InvalidFieldException(path, $"'{path}' is not a parameter of the tool '{tool.Id}'.");
    }

    // The path of the first member of `value` (or of a value inside it) that `schema` does not declare in a closed
    // object, or null. A value whose kind the schema does not describe is left to the tool
    private static string? FirstUndeclared(JsonElement schema, JsonElement value, string at)
    {
        if (schema.ValueKind != JsonValueKind.Object)
            return null;

        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var properties = schema.TryGetProperty("properties", out var p) && p.ValueKind == JsonValueKind.Object
                    ? p
                    : (JsonElement?)null;
                var closed = schema.TryGetProperty("additionalProperties", out var additional) &&
                             additional.ValueKind == JsonValueKind.False;

                foreach (var member in value.EnumerateObject())
                {
                    var path = at.Length == 0 ? member.Name : $"{at}.{member.Name}";
                    if (properties is { } declared && declared.TryGetProperty(member.Name, out var memberSchema))
                    {
                        if (FirstUndeclared(memberSchema, member.Value, path) is { } inner)
                            return inner;
                    }
                    else if (closed)
                        return path;
                }

                return null;
            }
            case JsonValueKind.Array when schema.TryGetProperty("items", out var items):
            {
                var index = 0;
                foreach (var item in value.EnumerateArray())
                {
                    if (FirstUndeclared(items, item, $"{at}[{index}]") is { } inner)
                        return inner;
                    index++;
                }

                return null;
            }
            default:
                return null;
        }
    }
}
