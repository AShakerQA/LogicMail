using Azure.Core;
using Azure.Identity;
using Microsoft.WindowsAzure.ResourceStack.Common.Collections;
using Newtonsoft.Json.Linq;

namespace LogicMail.Extensions.Core;

// Use the selected identity as the credential cache key. System-assigned is the
// only case in which the designer omits the selection entirely.
internal readonly record struct MailIdentity
{
    internal const string ResourceIdKey = "managedIdentityResourceId";
    private const string ClientIdKey = "managedIdentityClientId";
    private const string IdentityType = "Microsoft.ManagedIdentity/userAssignedIdentities";

    internal ResourceIdentifier? ResourceId { get; private init; }
    internal Guid? ClientId { get; private init; }

    internal static MailIdentity Parse(InsensitiveDictionary<JToken> connection)
    {
        bool byResource = connection.TryGetValue(ResourceIdKey, out var resource);
        bool byClient = connection.TryGetValue(ClientIdKey, out var client);
        if (byResource && byClient) throw Invalid();

        if (byResource)
        {
            if (resource?.Type != JTokenType.String || (string?)resource is not { } path)
                throw Invalid();
            return new MailIdentity { ResourceId = ParseResourceId(path) };
        }

        // Earlier preview deployments configured the client GUID directly.
        if (!byClient) return default;
        if (client?.Type != JTokenType.String || !Guid.TryParseExact((string?)client, "D", out var guid) ||
            guid == Guid.Empty) throw new MailException("InvalidConnection");
        return new MailIdentity { ClientId = guid };
    }

    private static ResourceIdentifier ParseResourceId(string path)
    {
        // ResourceIdentifier accepts other ARM types, child resources and URI suffixes.
        // This connection can only select one top-level user-assigned identity.
        if (path.Length is 0 or > 1024 || path[0] != '/' || path.EndsWith('/') ||
            path.Count(c => c == '/') != 8 ||
            path.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || "\\?#%".Contains(c)))
            throw Invalid();

        if (!ResourceIdentifier.TryParse(path, out var id) || id is null ||
            !string.Equals(id.ResourceType.ToString(), IdentityType, StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParseExact(id.SubscriptionId, "D", out var subscription) || subscription == Guid.Empty ||
            string.IsNullOrEmpty(id.ResourceGroupName) || id.ResourceGroupName is "." or ".." ||
            string.IsNullOrEmpty(id.Name) || !id.Name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw Invalid();
        return id;
    }

    internal ManagedIdentityId ToCredentialId() =>
        ResourceId is not null ? ManagedIdentityId.FromUserAssignedResourceId(ResourceId) :
        ClientId is Guid id ? ManagedIdentityId.FromUserAssignedClientId(id.ToString()) :
        ManagedIdentityId.SystemAssigned;

    private static MailException Invalid() => new("InvalidManagedIdentity");
}
