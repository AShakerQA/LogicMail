using Microsoft.WindowsAzure.ResourceStack.Common.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace LogicMail.Extensions.Tests;

public sealed class DesignerConnectionTests
{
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
