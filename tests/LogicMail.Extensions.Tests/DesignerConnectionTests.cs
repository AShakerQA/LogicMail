using Microsoft.WindowsAzure.ResourceStack.Common.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace LogicMail.Extensions.Tests;

public sealed class DesignerConnectionTests
{
    [Fact]
    public void CompleteOpensInWholeArrayModeForTheDeliveryIdsFromRetrieve()
    {
        var actions = new LogicMailServiceOperationsProvider().GetOperations(true)
            .ToDictionary(op => op.Id, op => JObject.Parse(op.ToJson())["properties"]!["manifest"]!);
        var outputs = actions[LogicMailServiceOperationsProvider.Retrieve]["outputs"]!["properties"]!["body"]!["properties"]!;
        var ids = outputs["messageIds"]!;
        var complete = actions[LogicMailServiceOperationsProvider.Complete]["inputs"]!;
        var target = complete["properties"]!["messageIds"]!;

        Assert.Equal("Message IDs for delivery", (string?)ids["title"]);
        Assert.Equal("Delivered message IDs", (string?)target["title"]);
        Assert.Equal("array", (string?)target["x-ms-editor-options"]!["initialMode"]);
        Assert.Equal("messageIds", (string?)Assert.Single(complete["required"]!));
        foreach (var list in new[] { ids, target })
        {
            Assert.Equal("array", (string?)list["type"]);
            Assert.Equal("string", (string?)list["items"]!["type"]);
            Assert.NotEqual((string?)list["title"], (string?)list["items"]!["title"]);
        }

        var files = outputs["attachments"]!;
        Assert.Equal("Attachments", (string?)files["title"]);
        Assert.Equal("array", (string?)files["type"]);
        Assert.Equal("object", (string?)files["items"]!["type"]);
        Assert.Equal("string", (string?)files["items"]!["properties"]!["fileName"]!["type"]);
        Assert.Equal("string", (string?)files["items"]!["properties"]!["contentBytes"]!["type"]);
    }

    [Fact]
    public void ServiceAndBothActionManifestsExposeTheSameFlatConnectionFields()
    {
        var provider = new LogicMailServiceOperationsProvider();
        // The designer treats each key in the serialized map as a field, including any wrapper.
        var service = JObject.Parse(provider.GetService().ToJson());
        var fields = Assert.IsType<JObject>(service.SelectToken("properties.connectionParameters"));
        Assert.Equal(new[] { "mailbox", "managedIdentityResourceId", "maxPayloadMB" },
            fields.Properties().Select(p => p.Name).Order(StringComparer.Ordinal));

        Assert.Equal("string", (string?)fields.SelectToken("mailbox.type"));
        Assert.Equal("true", (string?)fields.SelectToken("mailbox.uiDefinition.constraints.required"));
        Assert.Equal("string", (string?)fields.SelectToken("managedIdentityResourceId.type"));
        Assert.Equal("false", (string?)fields.SelectToken("managedIdentityResourceId.uiDefinition.constraints.required"));
        Assert.Equal("identitypicker", (string?)fields.SelectToken("managedIdentityResourceId.uiDefinition.constraints.editor"));
        Assert.Equal("int", (string?)fields.SelectToken("maxPayloadMB.type"));
        Assert.Equal("false", (string?)fields.SelectToken("maxPayloadMB.uiDefinition.constraints.required"));

        var actions = provider.GetOperations(expandManifest: true).ToDictionary(action => action.Id);
        foreach (var id in new[] { LogicMailServiceOperationsProvider.Retrieve, LogicMailServiceOperationsProvider.Complete })
        {
            var action = JObject.Parse(actions[id].ToJson());
            var actionFields = action.SelectToken("properties.manifest.connector.properties.connectionParameters");
            Assert.True(JToken.DeepEquals(fields, actionFields), $"Connection fields differ for {id}.");
        }
    }
}
