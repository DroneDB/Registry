using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using NUnit.Framework;
using Registry.Web.Services.Configuration;
using Shouldly;
using static Registry.Web.Test.ProcessingNodes.NodeWorld;

namespace Registry.Web.Test.ProcessingNodes;

/// <summary>
/// The configuration view (<c>GET /sys/config</c>) of the nodes the operator configured: an entry with a token says that it
/// has one and never what it is, as every other secret of the view; the rest of the entry is shown as configured.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~NodeConfigurationViewTests"
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class NodeConfigurationViewTests
{
    private const string P = "AppSettings:ProcessingPlatform:NodeOdx:";
    private const string Token = "cfg-Tok/en+5e2a==";

    [Test]
    public async Task TheTokenOfAConfiguredNode_IsShownAsSet_AndNeverSent()
    {
        using var world = await StartAsync(new Dictionary<string, string>
        {
            [P + "0:Token"] = Token,
            [P + "1:Id"] = "shared",
            [P + "1:Url"] = "https://shared-node.example",
            [P + "1:RequiresUserToken"] = "true"
        });

        var reply = await world.GetAsync("/sys/config", InstanceAdmin);

        reply.Status.ShouldBe(200, reply.Text);
        reply.Text.ShouldNotContain(Token);
        reply.Text.ShouldNotContain(System.Uri.EscapeDataString(Token));
        reply.Text.ShouldNotContain("cfg-Tok");

        // The tool gating is a section of the same name (its keys are in ProcessingPlatform too)
        var field = reply.Json["sections"]!.AsArray()
            .Where(s => s!["name"]!.GetValue<string>() == "ProcessingPlatform")
            .SelectMany(s => s!["fields"]!.AsArray())
            .Single(f => f!["key"]!.GetValue<string>() == "NodeOdx")!;
        field["isSet"]!.GetValue<bool>().ShouldBeTrue();
        var nodes = JsonNode.Parse(field["currentValue"]!.GetValue<string>())!.AsArray();
        nodes.Select(n => n!["Id"]!.GetValue<string>()).ShouldBe(["cfg", "shared"]);
        nodes[0]!["Token"]!.GetValue<string>().ShouldBe(ConfigurationFields.SecretPlaceholder);
        nodes[0]!["Url"]!.GetValue<string>().ShouldBe("http://config-node.local:3000");
        nodes[1]!["Token"].ShouldBeNull();
        nodes[1]!["RequiresUserToken"]!.GetValue<bool>().ShouldBeTrue();
    }
}
