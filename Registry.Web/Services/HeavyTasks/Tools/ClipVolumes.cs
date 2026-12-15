using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Registry.Ports.DroneDB;
using Registry.Web.Exceptions;
using Registry.Web.Services.HeavyTasks.Ports;

namespace Registry.Web.Services.HeavyTasks.Tools;

/// <summary>
/// The clip volumes of a point cloud clip request: the side to keep, how a point matches several boxes, and the boxes. The
/// one place that reads them from the parameters of a task, checks them and hands them to libddb
/// (<see cref="ToOptions"/>), for the tool that downloads the clip and the tool that saves it in the dataset. A parameter
/// that breaks a rule is an <see cref="InvalidFieldException"/> (400) whose key is the path of the member in
/// <c>params</c>, with the index of the box counted from 0 (<c>keep</c>, <c>boxes</c>, <c>boxes[1].axes</c>), so a client
/// shows it at the field and the request never waits in the queue to fail.
/// </summary>
public sealed record ClipVolumes(string Keep, string Match, IReadOnlyList<ClipBox> Boxes)
{
    /// <summary>The most boxes: each takes four uniform vectors of the point shader, and WebGL 2 guarantees 256.</summary>
    public const int MaxBoxes = 64;

    /// <summary>How far from a right angle two edges of a box may be: <c>|a . b| &lt;= tolerance * |a| * |b|</c>.</summary>
    public const double RightAngleTolerance = 1e-6;

    /// <summary>
    /// The members of the volumes in the JSON schema of the parameters of a clip tool (<c>keep</c>, <c>match</c>,
    /// <c>boxes</c>), with the rules <see cref="Parse"/> checks: a fragment of the <c>properties</c> object.
    /// </summary>
    public static readonly string SchemaProperties =
        $$"""
        "keep": { "type": "string", "enum": ["inside", "outside"], "description": "The points inside the clip volumes, or those outside." },
        "match": { "type": "string", "enum": ["any", "all"], "default": "any", "description": "A point matches the volumes when it is in any box, or in every box." },
        "boxes": {
          "type": "array",
          "minItems": 1,
          "maxItems": {{MaxBoxes}},
          "description": "Oriented boxes in the coordinates of the COPC of the point cloud.",
          "items": {
            "type": "object",
            "required": ["center", "axes"],
            "properties": {
              "center": { "type": "array", "items": { "type": "number" }, "minItems": 3, "maxItems": 3 },
              "axes": {
                "type": "array",
                "minItems": 3,
                "maxItems": 3,
                "description": "The three edges as vectors with their full length, at right angles.",
                "items": { "type": "array", "items": { "type": "number" }, "minItems": 3, "maxItems": 3 }
              }
            },
            "additionalProperties": false
          }
        }
        """;

    /// <summary>The volumes of the parameters <paramref name="p"/> of a request.</summary>
    /// <exception cref="InvalidFieldException">A parameter breaks a rule.</exception>
    public static ClipVolumes Parse(ToolParameters p) => new(
        Choice(p.Value("keep"), "keep", null, ClipKeep.Values),
        Choice(p.Value("match"), "match", ClipMatch.Any, ClipMatch.Values),
        ReadBoxes(p.Value("boxes")));

    /// <summary>The options of <c>DDBClipPointCloud</c> for these volumes.</summary>
    public PointCloudClipOptions ToOptions(bool overwrite, long? maxBytes) =>
        new(Keep, Match, Boxes, overwrite, maxBytes);

    private static string Choice(JsonElement? value, string field, string? whenAbsent, IReadOnlyList<string> allowed)
    {
        var rule = $"'{field}' must be {string.Join(" or ", allowed.Select(a => $"'{a}'"))}";
        if (value is not { } json)
            return whenAbsent ?? throw new InvalidFieldException(field, rule);

        return json.ValueKind == JsonValueKind.String && json.GetString() is { } text && allowed.Contains(text)
            ? text
            : throw new InvalidFieldException(field, rule);
    }

    private static List<ClipBox> ReadBoxes(JsonElement? value)
    {
        var rule = $"'boxes' must be an array of 1 to {MaxBoxes} boxes";
        if (value is not { ValueKind: JsonValueKind.Array } array || array.GetArrayLength() is < 1 or > MaxBoxes)
            throw new InvalidFieldException("boxes", rule);

        var boxes = new List<ClipBox>(array.GetArrayLength());
        foreach (var item in array.EnumerateArray())
            boxes.Add(ReadBox(item, boxes.Count));
        return boxes;
    }

    private static ClipBox ReadBox(JsonElement json, int index)
    {
        var at = $"boxes[{index}]";
        if (json.ValueKind != JsonValueKind.Object)
            throw new InvalidFieldException(at, $"'{at}' must be an object with a center and three axes");

        var center = json.TryGetProperty("center", out var c) ? Numbers(c, 3) : null;
        if (center is null)
            throw new InvalidFieldException($"{at}.center", $"'{at}.center' must be three finite numbers");

        var axes = new List<double[]>(3);
        if (json.TryGetProperty("axes", out var a) && a.ValueKind == JsonValueKind.Array && a.GetArrayLength() == 3)
            axes.AddRange(a.EnumerateArray().Select(edge => Numbers(edge, 3)).OfType<double[]>());
        if (axes.Count != 3)
            throw new InvalidFieldException($"{at}.axes", $"'{at}.axes' must be three edges of three finite numbers each");

        var lengths = axes.Select(Length).ToArray();
        if (lengths.Any(l => !double.IsFinite(l) || l <= 0))
            throw new InvalidFieldException($"{at}.axes", $"'{at}.axes' must have edges with a length above 0");
        for (var i = 0; i < 3; i++)
            for (var j = i + 1; j < 3; j++)
                if (Math.Abs(Dot(axes[i], axes[j])) > RightAngleTolerance * lengths[i] * lengths[j])
                    throw new InvalidFieldException($"{at}.axes", $"'{at}.axes' must have edges at right angles");

        return new ClipBox(center, [.. axes]);
    }

    // The finite numbers of a JSON array of exactly `count` items, or null
    private static double[]? Numbers(JsonElement json, int count)
    {
        if (json.ValueKind != JsonValueKind.Array || json.GetArrayLength() != count)
            return null;

        var values = new double[count];
        var i = 0;
        foreach (var item in json.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetDouble(out values[i]) || !double.IsFinite(values[i]))
                return null;
            i++;
        }

        return values;
    }

    private static double Dot(double[] a, double[] b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];

    private static double Length(double[] v) => Math.Sqrt(Dot(v, v));
}
